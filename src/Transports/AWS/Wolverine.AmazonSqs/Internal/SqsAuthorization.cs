using System.Net;
using Amazon.Runtime;

namespace Wolverine.AmazonSqs.Internal;

/// <summary>
/// GH-6803. An SQS call refused because the credentials lack the permission, as opposed to a transient failure
/// </summary>
internal static class SqsAuthorization
{
    public static bool IsNotAuthorized(Exception e)
    {
        for (var inner = e; inner != null; inner = inner.InnerException)
        {
            if (inner is AmazonServiceException service &&
                (service.StatusCode == HttpStatusCode.Forbidden ||
                 (service.ErrorCode?.Contains("AccessDenied", StringComparison.OrdinalIgnoreCase) ?? false)))
            {
                return true;
            }
        }

        return false;
    }
}
