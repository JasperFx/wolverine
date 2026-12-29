using System.Collections.Concurrent;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Persistence.Sagas;

namespace ActorTests.Specs;

// GH-7088. The actor of the specifications about answering a request from outside a Wolverine handler: a contract that
// asks a signer for a signature. The signer is a person with a link, so the request carries a reply token. Everything a
// specification asserts is in the contract's own stored state

public record SendContract([property: SagaIdentity] Guid ContractId, string Signer);

/// <summary>The request. Whatever reaches the signer puts the token in the link it sends them</summary>
public record AskForSignature(Guid ContractId, string Signer, string Token);

/// <summary>The reply. It carries no id for the contract</summary>
public record ContractSigned(string Name, bool Smudged = false);

/// <summary>A message the contract handles, but not the reply its requests take</summary>
public record ContractWithdrawn(string Reason);

public record ArchiveContract([property: SagaIdentity] Guid ContractId);

/// <summary>A contract. Sending it asks a signer for a signature, which must come within 3 days</summary>
[WolverineIgnore]
[Actor("contract")]
public class Contract : Actor
{
    public static readonly TimeSpan TimeToSign = TimeSpan.FromDays(3);

    public Guid Id { get; set; }

    /// <summary>The signer asked by each request, by the id <c>Request()</c> gave it</summary>
    public Dictionary<Guid, string> Signers { get; set; } = new();

    /// <summary>What happened to the contract, in the order it happened</summary>
    public List<string> Log { get; set; } = [];

    #region sample_actor_request_with_reply_token

    public void StartOrHandle(SendContract command)
    {
        Id = command.ContractId;

        // Sent when this message succeeds. The token is good for one ContractSigned, until the time to sign is up
        var requestId = Request<AskForSignature, ContractSigned>(
            token => new AskForSignature(command.ContractId, command.Signer, token), TimeToSign);

        // The reply carries this id, as any reply to a request does
        Signers[requestId] = command.Signer;
    }

    #endregion

    public void Handle(ContractSigned signed, Envelope envelope)
    {
        if (signed.Smudged) throw new InvalidOperationException("The signature cannot be read");

        var signer = Signers.GetValueOrDefault(ActorRequests.RequestIdOf(envelope) ?? Guid.Empty, "nobody");
        Log.Add($"{signer} signed as {signed.Name}");
    }

    public void Handle(RequestTimedOut<AskForSignature> timedOut) =>
        Log.Add($"{timedOut.Request.Signer} did not sign in time");

    public void Handle(ContractWithdrawn withdrawn) => Log.Add("withdrawn");

    public void Handle(ArchiveContract command) => MarkCompleted();
}

/// <summary>
///     Reaches the signers: keeps the token each one was sent, by contract and signer. A signer with a signature on file
///     is not sent anything, and the request is answered here, as any Wolverine handler answers one
/// </summary>
[WolverineIgnore]
public static class SignatureDesk
{
    public const string OnFile = "the notary";

    private static readonly ConcurrentDictionary<(Guid, string), string> Tokens = new();

    public static ContractSigned? Handle(AskForSignature ask)
    {
        Tokens[(ask.ContractId, ask.Signer)] = ask.Token;
        return ask.Signer == OnFile ? new ContractSigned("a stamp") : null;
    }

    public static string TokenSentTo(string signer, Guid contract) =>
        Tokens.TryGetValue((contract, signer), out var token)
            ? token
            : throw new InvalidOperationException($"{signer} was sent no token for contract {contract}");
}
