# Message Encryption

Wolverine ships with optional application-layer AES-256-GCM encryption of
message bodies. Use it when transport-level TLS is not enough -- typical drivers:

- Compliance regimes (PCI-DSS, HIPAA, GDPR) that require at-rest message body
  encryption above what the broker provides.
- Hosted/shared brokers where the operator should not be able to read message
  contents from queue inspection or backups.
- Selective protection of sensitive message types (`PaymentDetails`,
  `MedicalRecord`) while keeping the rest in plain JSON for debuggability.

## Quickstart

```csharp
opts.UseEncryption(new InMemoryKeyProvider(
    defaultKeyId: "k1",
    keys: new Dictionary<string, byte[]> { ["k1"] = key32 }));
```

This encrypts every outgoing message body with AES-256-GCM under the key
registered as `k1`. Inbound messages with the encrypted content-type
(`application/wolverine-encrypted+json`) are decrypted automatically.

> **Configuration order is order-insensitive.**
> `UseSystemTextJsonForSerialization` and `UseNewtonsoftForSerialization` only
> replace the default serializer when its content-type is `application/json`,
> so calling them after `UseEncryption` is a no-op against the default and
> leaves the encrypting serializer in place. Calling `UseEncryption` more than
> once throws -- configure encryption exactly once during host setup.

## The `IKeyProvider` interface

```csharp
public interface IKeyProvider
{
    string DefaultKeyId { get; }
    ValueTask<byte[]> GetKeyAsync(string keyId, CancellationToken cancellationToken);
}
```

Wolverine ships an `InMemoryKeyProvider` for tests and samples. For
production, write a thin adapter over your KMS -- Azure Key Vault, AWS KMS,
HashiCorp Vault. Wrap it with `CachingKeyProvider`:

```csharp
opts.UseEncryption(new CachingKeyProvider(myKmsProvider, ttl: TimeSpan.FromMinutes(5)));
```

The serializer hits the provider on every send and every receive; the cache
keeps that bounded.

### Serving the last known key when a refresh fails <Badge type="tip" text="7.0" /> {#serving-the-last-known-key-when-a-refresh-fails}

When a cached key's TTL expires, the next call asks the inner provider again.
By default, if that refresh fails, the call throws. The serializer wraps any
exception other than `OperationCanceledException` from the key provider in
`EncryptionKeyNotFoundException`. Either way an inbound encrypted message goes
to the dead-letter queue, and an outbound send fails. A throttled or briefly
unavailable KMS at a TTL boundary is enough to cause this.

A key-id's bytes never change, so the cache can safely keep serving them
while the KMS is unreachable. Opt in with `serveLastKnownKeyOnRefreshFailure`:

```csharp
opts.UseEncryption(new CachingKeyProvider(
    myKmsProvider,
    ttl: TimeSpan.FromHours(1),
    serveLastKnownKeyOnRefreshFailure: true));
```

With this on:

- A refresh that throws `KeyNotFoundException` still throws, and the key is
  evicted. Make your adapter throw `KeyNotFoundException` when the KMS says
  the key is gone or disabled (map the KMS's "key disabled" or "key not
  found" answer to it), so revocation still takes effect at the next refresh.
  It also stops every other refresh of that key-id, including one already in
  flight, from falling back on the bytes it held; until a refresh succeeds,
  each failure throws.
- Any other exception, including the inner provider's own timeout, serves
  the bytes last resolved for that key-id.
- The next call retries the inner provider. Concurrent callers still share
  one inner call. Once a refresh succeeds, the key is cached for a full TTL
  again.
- A key-id that has never resolved has nothing to fall back on, so its
  first failure still throws, and the next call retries the inner provider.
- Each fallback adds a `wolverine.encryption.key.last_known_served` event, tagged
  with the key-id and exception type, to the activity of the call that performs
  the refresh. Callers that only wait on that shared refresh don't get their own event.

The byte array returned by `GetKeyAsync` is treated as a borrowed reference
owned by the provider. Callers must not mutate it or call
`CryptographicOperations.ZeroMemory` on it -- doing so corrupts caching
providers like `InMemoryKeyProvider`.

## Selective encryption

Per-message-type:

```csharp
opts.RegisterEncryptionSerializer(provider);
opts.Policies.ForMessagesOfType<PaymentDetails>().Encrypt();
```

`Encrypt()` is symmetric: outgoing messages of type `T` are encrypted, and
inbound messages of type `T` MUST arrive encrypted (see
[Receive-side enforcement](#receive-side-enforcement) below).

Per-endpoint (sender-side):

```csharp
opts.RegisterEncryptionSerializer(provider);
opts.PublishAllMessages().ToRabbitExchange("sensitive").Encrypted();
```

Per-listener (receive-side):

```csharp
opts.UseEncryption(provider);
opts.ListenAtPort(5500).RequireEncryption();
```

`RequireEncryption()` marks a listener as accepting only encrypted envelopes.
It is the receive-side counterpart to the sender-side `.Encrypted()` extension.
The two are intentionally named differently because subscribers and listeners
have different configuration surfaces, and the asymmetric naming prevents
method-shadowing on `LocalQueueConfiguration` (which is both a subscriber and
a listener).

Both per-type and per-endpoint require `RegisterEncryptionSerializer(provider)`
(or `UseEncryption(provider)`) earlier in the same configuration so the
encrypting serializer is registered with the runtime.

Selection precedence on send: per-type > endpoint > global default. Per-type
rules run after per-endpoint rules in the runtime pipeline, so a per-type
marker takes effect last and wins. For the encryption feature specifically
this distinction is moot -- both per-type `Encrypt<T>()` and per-endpoint
`Encrypted()` swap to the same encrypting-serializer instance, so the
resulting envelope is the same regardless of which marker fired last. The
distinction matters if you write your own envelope rules that compete with
the built-in ones.

### Receive-side enforcement

By default, receive-side dispatch is content-type-driven: any envelope
arriving with `application/wolverine-encrypted+json` is decrypted; envelopes
with other content-types are deserialized normally. This preserves mixed-mode
configurations and rolling-deploy scenarios where some senders have not yet
been upgraded.

When a type is marked via `Policies.ForMessagesOfType<T>().Encrypt()` OR a
listener is marked via `.RequireEncryption()`, inbound envelopes for that
type/listener that arrive without encryption (content-type ≠
`application/wolverine-encrypted+json`) are routed to the dead-letter queue
with `EncryptionPolicyViolationException`. No bytes are ever passed to a
serializer for a forged plaintext envelope. Either marker is sufficient
on its own.

### Fault events

Wolverine's auto-published `Fault<T>` events interact with encryption in
three ways worth calling out explicitly.

**Per-type encryption auto-pairs with `Fault<T>`.** When you call
`Policies.ForMessagesOfType<PaymentDetails>().Encrypt()`, Wolverine also
registers the encrypting serializer rule for `Fault<PaymentDetails>` and
adds `typeof(Fault<PaymentDetails>)` to the receive-side encryption
requirement set. The auto-published fault for a failing `PaymentDetails`
handler reaches the broker as ciphertext, and a `Fault<PaymentDetails>`
arriving plaintext at any listener is dead-lettered with
`EncryptionPolicyViolationException` -- same protection, both sides. No
manual setup. Skipped for value-type `T` because `Fault<T>` requires
`T : class`.

**Exception messages may carry payload-derived plaintext.** A handler that
throws `new ValidationException($"Card {model.CardNumber} declined")`
captures the card number into `Fault<T>.Exception.Message`. Even with
encryption enabled on the wire, the exception text is in the body and
visible to any subscriber that decrypts the fault. For regulated
environments, suppress the message and/or stack trace via the redaction
knobs on `PublishFaultEvents`:

```csharp
// Type-only — redacts every Fault<T>.Exception.Message and .StackTrace
// across the whole host. Type names survive (they are in your source
// code anyway).
opts.PublishFaultEvents(includeExceptionMessage: false, includeStackTrace: false);

// Per-type — only PaymentDetails faults are redacted; other types keep
// the full default. The per-type call is fully specified — the values
// you pass are stored as-is and do not inherit subsequent changes to
// the global defaults above.
opts.Policies.ForMessagesOfType<PaymentDetails>()
    .PublishFault(includeExceptionMessage: false);
```

The redaction recurses through inner exceptions and
`AggregateException.InnerExceptions`. The `Type` field is always
preserved. Redacted values are `string.Empty` for `Message` and `null`
for `StackTrace`.

> **Note:** redaction targets `Fault<T>.Exception` only. The original
> message instance `T` carried as `Fault<T>.Message` is unchanged -- that
> is what fault events are for. If `T` itself is sensitive, the per-type
> `Encrypt()` pairing above is the right tool: the entire fault body
> (including `T` and the `ExceptionInfo`) travels encrypted on the wire.

**`RequireEncryption()` is a receive-side guard only.** Marking a listener
with `.RequireEncryption()` rejects unencrypted inbound envelopes on that
listener but does not constrain outbound republishes. An auto-published
`Fault<T>` triggered by a failure on a `RequireEncryption()` listener
routes via the global routing graph; whether it is encrypted on its
outbound hop depends on the per-type / per-endpoint encryption
configuration for `Fault<T>` (or, with the auto-pairing above, for `T`).
The two markers solve different problems and intentionally do not
cross-cut.

## Key rotation

Static `DefaultKeyId`. Rotate by deploying a new provider with the new
key-id alongside the old keys:

1. Add the new key under `key-2025-q1`, keep `key-2024-q4` listed.
2. Update `DefaultKeyId` to `key-2025-q1`.
3. Deploy. New outgoing messages encrypt under `key-2025-q1`; in-flight or
   replayed messages with `key-2024-q4` still decrypt.
4. After the longest plausible message lifetime, drop `key-2024-q4` on a
   follow-up deploy.

## Integrity guarantees and header-leak caveat

The message body is encrypted with AES-256-GCM (confidentiality + integrity).

`MessageType`, the encryption `key-id` header, and the inner-content-type
header are *not* encrypted, but they ARE bound into the AEAD tag as
associated authenticated data. Tampering any of those three on the wire
causes decryption to fail; the envelope goes to DLQ as
`MessageDecryptionException`. This blocks cross-handler attacks where an
attacker re-stamps a legitimately encrypted envelope with a different
`MessageType` to route the decrypted body into the wrong handler.

`CorrelationId`, `SagaId`, `TenantId`, and any custom headers are NEITHER
encrypted NOR integrity-protected -- brokers may need them for routing and
they can vary in transit.

> **Rule:** if a value is sensitive, put it in the message body, not in
> headers.

> **Operator note:** a `MessageDecryptionException` on a known-good
> ciphertext can mean either body tampering OR routing-metadata tampering
> (`MessageType` swap attack).

## Error handling

The encrypting serializer and receive-side guard raise three distinct
exception types on receive:

- `EncryptionKeyNotFoundException` -- missing or unknown `key-id` header,
  or the key provider could not resolve the key.
- `MessageDecryptionException` -- GCM tag mismatch (body tampering or
  routing-metadata tampering) or malformed body. Always poison: tampered
  or corrupted ciphertext will not decrypt on retry.
- `EncryptionPolicyViolationException` -- an envelope arrived without
  encryption but the receiving message type or listener has been marked
  as requiring it. Raised by the receive-side guard before any serializer
  runs; no bytes are interpreted.

All three extend `MessageEncryptionException` for users who want to match
any of them.

> **Note on retry policies:** all three exception types are raised before
> handler dispatch (deserialization or the receive-side guard), so Wolverine's
> pipeline routes them directly to the dead-letter queue -- user `OnException<>`
> retry rules do not apply to them in the current runtime. If your provider is
> a remote KMS that can have transient outages, consider implementing the
> retry/backoff inside your `IKeyProvider` rather than relying on Wolverine's
> failure policies, and see
> [Serving the last known key when a refresh fails](#serving-the-last-known-key-when-a-refresh-fails).

For diagnostics, configure a logger or a sink on the dead-letter queue and
filter on `Envelope.Headers["exception-type"]` when storage is configured.

## What's not included

- **AES-CBC** -- Wolverine ships GCM only. CBC requires a separate MAC for
  integrity; GCM provides authenticated encryption by construction.
- **Header encryption** -- only the body is encrypted.
- **Asymmetric / per-recipient encryption** -- not supported.
- **Cloud-KMS adapters** -- write a thin `IKeyProvider` over your KMS;
  ready-made adapter packages may ship later.
- **Replay protection** -- encryption does not prevent replay; use Wolverine's
  existing `DeduplicationId` / `MessageIdentity` if you need it.
- **Field-level encryption and crypto-shredding** -- see the next section.

## Personal data and crypto-shredding with Tayra

Wolverine's `UseEncryption()` protects a message body *in flight and at rest in Wolverine's own
storage*, with one key per message type or endpoint. It is not a tool for protecting individual
fields of personal data, and it cannot "forget" one person's data on request.

For that, the officially sanctioned answer for the Critter Stack is [Tayra](https://tayra.dev).
Tayra provides field-level encryption of personal data, HMAC blind indexes so you can still query
on encrypted fields, and GDPR Article 17 erasure by deleting a data subject's key
(crypto-shredding). `Tayra.Wolverine` covers message bodies, the outbox, the inbox and dead
letters, and `Tayra.Marten` covers documents, events and projections. See the
[Tayra documentation](https://docs.tayra.dev) to get started.

Wolverine will not build its own crypto-shredding mechanism; use Tayra for that job, and use
`UseEncryption()` alongside it if you also want whole-envelope encryption on the wire.
