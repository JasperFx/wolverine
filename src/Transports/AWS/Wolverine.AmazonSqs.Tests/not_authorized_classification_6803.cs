using System.Net;
using Amazon.SQS;
using Amazon.SQS.Model;
using Shouldly;
using Wolverine.AmazonSqs.Internal;
using Xunit;

namespace Wolverine.AmazonSqs.Tests;

/// <summary>
/// GH-6803. An SQS receive refused by IAM or the queue policy is not authorized, not a blip worth retrying once a second
/// </summary>
public class not_authorized_classification_6803
{
    [Fact]
    public void access_denied_is_not_authorized()
    {
        SqsAuthorization.IsNotAuthorized(new AmazonSQSException("denied") { ErrorCode = "AccessDenied" })
            .ShouldBeTrue();
        SqsAuthorization.IsNotAuthorized(new AmazonSQSException("denied") { ErrorCode = "AccessDeniedException" })
            .ShouldBeTrue();
    }

    [Fact]
    public void forbidden_is_not_authorized()
    {
        SqsAuthorization.IsNotAuthorized(new AmazonSQSException("denied") { StatusCode = HttpStatusCode.Forbidden })
            .ShouldBeTrue();
    }

    [Fact]
    public void a_missing_queue_or_a_throttle_is_not()
    {
        SqsAuthorization.IsNotAuthorized(new QueueDoesNotExistException("gone")).ShouldBeFalse();
        SqsAuthorization.IsNotAuthorized(new AmazonSQSException("slow down")
        {
            ErrorCode = "ThrottlingException", StatusCode = HttpStatusCode.BadRequest
        }).ShouldBeFalse();
    }
}
