using Grpc.Core;
using Wolverine.Attributes;
using Wolverine.Grpc.Tests.GrpcMiddlewareScoping;
using Wolverine.Grpc.Tests.GrpcValidateConvention.Generated;

namespace Wolverine.Grpc.Tests.GrpcValidateConvention;

/// <summary>
///     Proto-first stub for the Validate convention tests. The static <c>Validate</c> method
///     exercises the <c>Status?</c> short-circuit path that M15 Phase 2 weaves into the
///     generated gRPC service wrapper.
/// </summary>
[WolverineGrpcService]
public abstract class ValidateGreeterStub : ValidatorGreeterTest.ValidatorGreeterTestBase
{
    /// <summary>
    ///     Returns a non-null <see cref="Status"/> to reject the call before the Wolverine
    ///     handler runs. Returning <c>null</c> lets execution continue normally.
    /// </summary>
    public static Status? Validate(ValidateGreetRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
            return new Status(StatusCode.InvalidArgument, "Name is required");

        if (request.Name.StartsWith("forbidden:", StringComparison.OrdinalIgnoreCase))
            return new Status(StatusCode.PermissionDenied, "Name prefix is not allowed");

        return null;
    }

    // GH-7028. A second Validate, for another request type, that also takes a service
    public static Status? Validate(ValidatePartRequest request, MiddlewareInvocationSink sink)
    {
        sink.Record(PartMarker);
        return request.Name == "nobody" ? new Status(StatusCode.NotFound, "Nobody to part from") : null;
    }

    public const string PartMarker = "ValidateGreeterStub.Validate(ValidatePartRequest)";

    // GH-7028. ValidateLoaded takes no request, but it needs what Load made of one
    public static ValidateWave Load(ValidateWaveRequest request) => new(request.Name);

    [WolverineBefore]
    public static void ValidateLoaded(ValidateWave wave, MiddlewareInvocationSink sink) => sink.Record($"wave from {wave.Name}");

    // Needs it too, and comes before Load in the alphabet
    public static void Before(ValidateWave wave, MiddlewareInvocationSink sink) => sink.Record($"before the wave from {wave.Name}");

    // Returns the request type of another RPC, which must still get its own Validate
    [WolverineBefore]
    public static ValidateGreetRequest LoadGreeting(ValidateWaveRequest request) => new() { Name = request.Name };

    // Takes and returns what only Load can make, so nothing gives it one for Greet
    [WolverineBefore]
    public static ValidateWave Normalize(ValidateGreetRequest request, ValidateWave wave, MiddlewareInvocationSink sink)
    {
        sink.Record(NormalizeMarker);
        return wave;
    }

    public const string NormalizeMarker = "ValidateGreeterStub.Normalize";

    // Every call has a ServerCallContext of its own, whatever this one returns for Wave
    [WolverineBefore]
    public static ServerCallContext LoadContext(ValidateWaveRequest request, ServerCallContext context) => context;

    [WolverineBefore]
    public static void RecordMethod(ValidateGreetRequest request, ServerCallContext context, MiddlewareInvocationSink sink)
        => sink.Record($"called with {context.Method.Split('/').Last()}");
}

public record ValidateWave(string Name);
