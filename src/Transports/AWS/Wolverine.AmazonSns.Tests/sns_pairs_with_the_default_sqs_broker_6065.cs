using Shouldly;
using Wolverine.AmazonSns.Internal;
using Wolverine.AmazonSqs;
using Wolverine.AmazonSqs.Internal;
using Xunit;

namespace Wolverine.AmazonSns.Tests;

/// <summary>
/// GH-6065. The default SNS broker pairs with an SQS transport for its SNS-side SQS client and subscription-queue
/// provisioning. It paired with whichever SQS transport was registered first, which could be a named SQS broker in
/// another account. It now pairs with the default SQS broker. No AWS account or LocalStack needed.
/// </summary>
public class sns_pairs_with_the_default_sqs_broker_6065
{
    [Fact]
    public void named_sqs_broker_registered_first_is_not_the_pair()
    {
        var options = new WolverineOptions();

        options.AddNamedAmazonSqsBroker(new BrokerName("elsewhere"));
        options.UseAmazonSnsTransport();

        var sns = options.Transports.OfType<AmazonSnsTransport>().Single();
        sns.SQS.ShouldNotBeNull();
        sns.SQS.Protocol.ShouldBe("sqs");

        options.Transports.OfType<AmazonSqsTransport>().Single(x => x.Protocol == "elsewhere")
            .ShouldNotBeSameAs(sns.SQS);
    }

    [Fact]
    public void default_sqs_registered_first_is_the_pair()
    {
        var options = new WolverineOptions();

        options.UseAmazonSqsTransport();
        options.AddNamedAmazonSqsBroker(new BrokerName("elsewhere"));
        options.UseAmazonSnsTransport();

        var sns = options.Transports.OfType<AmazonSnsTransport>().Single();
        sns.SQS.ShouldBeSameAs(options.Transports.OfType<AmazonSqsTransport>().Single(x => x.Protocol == "sqs"));
    }
}
