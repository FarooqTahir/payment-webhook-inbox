using System.Security.Cryptography;
using System.Text;

namespace WebhookInbox.Api.Signatures;

public sealed record SignatureCheck(bool Valid, string? Error)
{
    public static readonly SignatureCheck Ok = new(true, null);

    public static SignatureCheck Fail(string error) => new(false, error);
}

/// <summary>
/// Stripe signs "{timestamp}.{raw body}" with HMAC-SHA256 and sends it in the Stripe-Signature
/// header as "t=...,v1=...". More than one v1 value can appear while a secret is being rolled.
/// </summary>
public static class StripeSignature
{
    public static readonly TimeSpan DefaultTolerance = TimeSpan.FromMinutes(5);

    public static SignatureCheck Verify(string payload, string? header, string secret, DateTimeOffset now, TimeSpan? tolerance = null)
    {
        if (string.IsNullOrWhiteSpace(header))
        {
            return SignatureCheck.Fail("Missing Stripe-Signature header.");
        }

        long? timestamp = null;
        var signatures = new List<string>();
        foreach (var part in header.Split(','))
        {
            var kv = part.Split('=', 2);
            if (kv.Length != 2)
            {
                continue;
            }

            if (kv[0].Trim() == "t" && long.TryParse(kv[1], out var t))
            {
                timestamp = t;
            }
            else if (kv[0].Trim() == "v1")
            {
                signatures.Add(kv[1].Trim());
            }
        }

        if (timestamp is null || signatures.Count == 0)
        {
            return SignatureCheck.Fail("Stripe-Signature header must contain t and v1.");
        }

        var age = now - DateTimeOffset.FromUnixTimeSeconds(timestamp.Value);
        if (age.Duration() > (tolerance ?? DefaultTolerance))
        {
            return SignatureCheck.Fail("Timestamp is outside the allowed tolerance.");
        }

        var expected = Hmac.Hex(secret, $"{timestamp}.{payload}");
        return signatures.Any(s => Hmac.FixedEquals(s, expected))
            ? SignatureCheck.Ok
            : SignatureCheck.Fail("No v1 signature matches the payload.");
    }

    public static string Sign(string payload, string secret, DateTimeOffset at)
    {
        var t = at.ToUnixTimeSeconds();
        return $"t={t},v1={Hmac.Hex(secret, $"{t}.{payload}")}";
    }
}

/// <summary>Razorpay sends HMAC-SHA256 of the raw body, hex encoded, in X-Razorpay-Signature.</summary>
public static class RazorpaySignature
{
    public static SignatureCheck Verify(string payload, string? header, string secret)
    {
        if (string.IsNullOrWhiteSpace(header))
        {
            return SignatureCheck.Fail("Missing X-Razorpay-Signature header.");
        }

        return Hmac.FixedEquals(header.Trim(), Hmac.Hex(secret, payload))
            ? SignatureCheck.Ok
            : SignatureCheck.Fail("Signature does not match the payload.");
    }

    public static string Sign(string payload, string secret) => Hmac.Hex(secret, payload);
}

internal static class Hmac
{
    public static string Hex(string secret, string message) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(message)));

    public static bool FixedEquals(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(a.ToLowerInvariant()), Encoding.ASCII.GetBytes(b));
}
