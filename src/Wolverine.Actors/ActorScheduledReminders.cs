using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using Wolverine.Attributes;

namespace Wolverine.Actors;

/// <summary>
///     GH-6409. The startup check for the reminders an actor's methods declare they schedule with
///     <c>[Schedules(..., Reminder = "...")]</c>. The declaration is diagnostic only and nothing at run time reads it, but a
///     reminder delivers its message to the actor itself, so a declared reminder whose message the actor doesn't handle
///     is refused, exactly as an <see cref="ActorReminderAttribute" /> is
/// </summary>
internal static class ActorScheduledReminders
{
    [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "Actor types are rooted by handler discovery. Diagnostic declarations only")]
    internal static void AssertValid(ActorType type)
    {
        var declarations = type.Type
            .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)
            .SelectMany(method => method.GetCustomAttributes<SchedulesAttribute>(true).Select(x => (Method: describe(method), Attribute: x)))
            .Concat(type.Type.GetCustomAttributes<SchedulesAttribute>(true).Select(x => (Method: "the actor type", Attribute: x)))
            .Where(x => x.Attribute.Reminder.IsNotEmpty());

        foreach (var (method, attribute) in declarations)
        {
            var messages = attribute.MessageTypes.Where(x => x != null).ToArray();
            if (messages.Length != 1)
            {
                throw new InvalidActorException(
                    $"Actor type {type.Type.FullNameInCode()} declares reminder '{attribute.Reminder}' on {method} with {messages.Length} message types. A reminder delivers one message, so [Schedules(..., Reminder = \"{attribute.Reminder}\")] names exactly one");
            }

            if (!type.Handles(messages[0]))
            {
                throw new InvalidActorException(
                    $"Actor type {type.Type.FullNameInCode()} declares reminder '{attribute.Reminder}' on {method} with message {messages[0].FullNameInCode()}, which it does not handle");
            }
        }
    }

    // Handle(DeviceReading)
    private static string describe(MethodInfo method)
        => $"{method.Name}({method.GetParameters().Select(x => x.ParameterType.Name).Join(", ")})";
}
