using Xunit;

namespace A2ac.Tests;

public class WebhooksTests
{
    private const string Body = "{\"id\":\"evt_1\",\"event\":\"ping\"}";
    private const string Header = "t=1765372800,v1=dbc4a9a9681527b415f376cf96d4b00ebf49a91a913c7d1aa37d9993933bba45";

    [Fact]
    public void AcceptsTheSignatureWithinTheTolerance() =>
        Assert.True(Webhooks.VerifyWebhookSignature("whsec_test", Header, Body, 300, 1765372900));

    [Fact]
    public void RejectsAChangedBodyAWrongSecretAndAnOldTimestamp()
    {
        Assert.False(Webhooks.VerifyWebhookSignature("whsec_test", Header, Body + " ", 300, 1765372900));
        Assert.False(Webhooks.VerifyWebhookSignature("whsec_other", Header, Body, 300, 1765372900));
        Assert.False(Webhooks.VerifyWebhookSignature("whsec_test", Header, Body, 300, 1765373200));
        Assert.False(Webhooks.VerifyWebhookSignature("whsec_test", "garbage", Body));
    }
}
