using Shouldly;
using Wolverine.Actors;

namespace ActorTests;

// GH-7088. The text of a reply token: what can be read back out of it, and that changing any part of it that matters
// names another request
public class actor_reply_token_7088
{
    private const string Actor = "actor://contract/tenant-a/0b0f9c5e-6f0a-4c39-9c58-3a7e2a9d1c11";
    private static readonly DateTimeOffset Expires = new(2027, 1, 4, 9, 0, 0, TimeSpan.Zero);

    private static ActorReplyToken read(string text)
    {
        ActorReplyToken.TryRead(text, out var token).ShouldBeTrue();
        return token!;
    }

    [Fact]
    public void a_token_reads_back()
    {
        var made = ActorReplyToken.New(typeof(VisitorAnswered));

        var token = read(made.TextFor(Actor, Expires));

        token.Actor.ShouldBe(Actor);
        token.ExpiresAt.ShouldBe(Expires);
        token.RequestId.ShouldBe(made.RequestId);
        token.Takes(typeof(VisitorAnswered)).ShouldBeTrue();
        token.Takes(typeof(OpenVisitorBook)).ShouldBeFalse();
    }

    [Fact]
    public void only_a_request_with_a_token_is_told_from_its_id()
    {
        ActorReplyToken.IsTokenRequest(ActorReplyToken.New(typeof(VisitorAnswered)).RequestId).ShouldBeTrue();
        ActorReplyToken.IsTokenRequest(Guid.NewGuid()).ShouldBeFalse();
    }

    [Fact]
    public void no_two_tokens_are_the_same()
    {
        ActorReplyToken.New(typeof(VisitorAnswered)).RequestId
            .ShouldNotBe(ActorReplyToken.New(typeof(VisitorAnswered)).RequestId);
    }

    [Fact]
    public void a_changed_reply_type_or_secret_names_another_request()
    {
        var made = ActorReplyToken.New(typeof(VisitorAnswered));
        var bytes = System.Buffers.Text.Base64Url.DecodeFromChars(made.TextFor(Actor, Expires));

        // One byte of the reply type's hash, then one of the secret
        foreach (var position in new[] { 3, 30 })
        {
            var changed = bytes.ToArray();
            changed[position] ^= 1;
            read(System.Buffers.Text.Base64Url.EncodeToString(changed)).RequestId.ShouldNotBe(made.RequestId);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-token")]
    [InlineData("not a token")]
    [InlineData("AQ")]
    [InlineData("é")]
    public void anything_else_is_not_a_token(string text) => ActorReplyToken.TryRead(text, out _).ShouldBeFalse();

    [Fact]
    public void text_that_is_too_long_is_not_decoded()
    {
        var text = ActorReplyToken.New(typeof(VisitorAnswered)).TextFor("actor://contract/" + new string('a', 5000), Expires);
        ActorReplyToken.TryRead(text, out _).ShouldBeFalse();
    }
}
