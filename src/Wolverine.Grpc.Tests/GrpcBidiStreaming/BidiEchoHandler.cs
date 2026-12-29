using System.Runtime.CompilerServices;
using Grpc.Core;
using Wolverine.Grpc.Tests.GrpcBidiStreaming.Generated;

namespace Wolverine.Grpc.Tests.GrpcBidiStreaming;

public static class BidiEchoHandler
{
    public static async IAsyncEnumerable<EchoReply> Handle(
        EchoRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        for (var i = 0; i < request.RepeatCount; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return new EchoReply { Text = request.Text };
        }

        switch (request.Text)
        {
            case "not found":
                throw new KeyNotFoundException("There is no such item");
            case "mapped by the application":
                throw new BidiEchoException("The echo is full");
            case "a status of its own":
                throw new RpcException(new Status(StatusCode.DataLoss, "The echo is lost"));
        }

        await Task.Yield();
    }
}

public class BidiEchoException(string message) : Exception(message);
