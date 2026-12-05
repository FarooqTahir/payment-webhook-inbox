using WebhookInbox.Api.Signatures;

namespace WebhookInbox.Tests;

public class SignatureTests
{
    private const string Secret = "whsec_test";
    private const string Payload = "{\"id\":\"evt_1\"}";
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Accepts_a_correctly_signed_stripe_payload()
    {
        var header = StripeSignature.Sign(Payload, Secret, Now);

        Assert.True(StripeSignature.Verify(Payload, header, Secret, Now).Valid);
    }

    [Fact]
    public void Rejects_a_stripe_payload_signed_with_another_secret()
    {
        var header = StripeSignature.Sign(Payload, "whsec_other", Now);

        var check = StripeSignature.Verify(Payload, header, Secret, Now);

        Assert.False(check.Valid);
        Assert.Contains("No v1 signature", check.Error);
    }

    [Fact]
    public void Rejects_a_stripe_payload_that_was_changed_after_signing()
    {
        var header = StripeSignature.Sign(Payload, Secret, Now);

        Assert.False(StripeSignature.Verify("{\"id\":\"evt_2\"}", header, Secret, Now).Valid);
    }

    [Fact]
    public void Rejects_a_stripe_signature_older_than_the_tolerance()
    {
        var header = StripeSignature.Sign(Payload, Secret, Now.AddMinutes(-6));

        var check = StripeSignature.Verify(Payload, header, Secret, Now);

        Assert.False(check.Valid);
        Assert.Contains("tolerance", check.Error);
    }

    [Fact]
    public void Accepts_any_matching_v1_while_a_secret_is_being_rolled()
    {
        var good = StripeSignature.Sign(Payload, Secret, Now).Split(",v1=")[1];
        var t = Now.ToUnixTimeSeconds();

        Assert.True(StripeSignature.Verify(Payload, $"t={t},v1=deadbeef,v1={good}", Secret, Now).Valid);
    }

    [Fact]
    public void Rejects_a_missing_or_malformed_stripe_header()
    {
        Assert.False(StripeSignature.Verify(Payload, null, Secret, Now).Valid);
        Assert.False(StripeSignature.Verify(Payload, "v1=abc", Secret, Now).Valid);
    }

    [Fact]
    public void Checks_razorpay_signatures_over_the_raw_body()
    {
        var signature = RazorpaySignature.Sign(Payload, "rzp_secret");

        Assert.True(RazorpaySignature.Verify(Payload, signature, "rzp_secret").Valid);
        Assert.False(RazorpaySignature.Verify(Payload, signature, "wrong").Valid);
        Assert.False(RazorpaySignature.Verify(Payload, null, "rzp_secret").Valid);
    }
}
