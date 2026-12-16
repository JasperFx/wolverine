using JasperFx.Descriptors;
using Wolverine.Runtime;

namespace Wolverine.ErrorHandling;

/// <summary>
/// Collection of failure handling policies for outgoing message send failures.
/// Unlike handler failure policies, unmatched exceptions return null
/// so the existing retry/circuit-breaker behavior is preserved.
/// </summary>
public class SendingFailurePolicies : IWithFailurePolicies, IOptionsValueAsStringArray
{
    /// <summary>
    /// Renders the failure rules as a string array so <see cref="OptionsDescription"/>
    /// shows one entry per rule instead of the default class ToString().
    /// </summary>
    public IReadOnlyList<string> ToOptionsValueStrings()
        => Failures.Select(rule => rule.ToString()!).ToArray();

    /// <summary>
    /// Collection of error handling policies for exception handling during the sending of a message
    /// </summary>
    public FailureRuleCollection Failures { get; } = new();

    /// <summary>
    /// Determine the continuation action for a sending failure.
    /// Returns null if no rule matches, allowing the existing retry/circuit-breaker
    /// behavior to proceed unchanged.
    /// </summary>
    public IContinuation? DetermineAction(Exception exception, Envelope envelope)
    {
        return DetermineAction(exception, envelope, out _);
    }

    /// <summary>
    /// GH-6681. <see cref="DetermineAction(System.Exception,Wolverine.Envelope)"/>, and also what the matching rule
    /// does on this send attempt, in the rule's own words, such as a custom action's description. The sending
    /// agents log it when the continuation runs
    /// </summary>
    internal IContinuation? DetermineAction(Exception exception, Envelope envelope, out SendingFailureRuleMatch? match)
    {
        // FailureRule.TryCreateContinuation uses Attempts for slot matching.
        // For sending failures, we use SendAttempts instead.
        var savedAttempts = envelope.Attempts;
        envelope.Attempts = envelope.SendAttempts;

        try
        {
            foreach (var rule in Failures)
            {
                if (rule.TryCreateContinuation(exception, envelope, out var continuation, out var action))
                {
                    match = new SendingFailureRuleMatch(rule.Match.Description, action);
                    return continuation;
                }
            }

            match = null;
            return null;
        }
        finally
        {
            envelope.Attempts = savedAttempts;
        }
    }

    /// <summary>
    /// Combine this policy set with a parent (global) policy set.
    /// Local rules take priority over parent rules.
    /// </summary>
    public SendingFailurePolicies CombineWith(SendingFailurePolicies parent)
    {
        var combined = new SendingFailurePolicies();

        // Local rules first (higher priority)
        foreach (var rule in Failures)
        {
            combined.Failures.Add(rule);
        }

        // Then parent rules
        foreach (var rule in parent.Failures)
        {
            combined.Failures.Add(rule);
        }

        return combined;
    }

    internal bool HasAnyRules => Failures.Any();
}

/// <summary>
/// GH-6681. Which sending failure rule took a failed send, and what it does on that attempt
/// </summary>
/// <param name="Exceptions">The rule's exception match, such as "All exceptions"</param>
/// <param name="Action">What the rule does on this send attempt, such as a custom action's description</param>
internal record SendingFailureRuleMatch(string Exceptions, string Action);
