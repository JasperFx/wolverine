namespace ActorTests.Specs;

/// <summary>
///     GH-7087. One application for every rule of one feature. A feature with several rules is an abstract class with a
///     nested class per rule ([BobcatRule]), and xUnit starts a class fixture once per class, so each rule would start an
///     application of its own. Put <c>[Collection&lt;HostOf&lt;the_feature, TheHost&gt;&gt;]</c> on the outer class instead: the
///     nested classes inherit it, and the application starts before the first of them and stops after the last.
///     <para>
///         The features don't share it, so what one leaves behind (paused actors, moved clocks, dead letters, slots that
///         changed owner) is never seen by another.
///     </para>
/// </summary>
/// <typeparam name="TFeature">The outer class of the feature, which only tells this application from the others</typeparam>
/// <typeparam name="THost">The application</typeparam>
public sealed class HostOf<TFeature, THost> : ICollectionFixture<THost> where TFeature : class where THost : class;

/// <summary>
///     GH-7087. One application for every feature that names it. Only for a feature that can't disturb another: every actor
///     it uses has an id of its own, and it doesn't move the clock, pause an actor and leave it paused, stop a slot, change
///     an option of the application, or read anything that counts the actors or messages of the whole application. A feature
///     that does any of that has an application to itself: <see cref="HostOf{TFeature,THost}" />.
/// </summary>
public sealed class SharedHost<THost> : ICollectionFixture<THost> where THost : class;
