using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;

namespace Wolverine.Http.CodeGen;

/// <summary>
///     GH-6843. The binding frames that <c>[AsParameters]</c> and <c>[FromQuery]</c> types absorb are written inline
///     by their parent frame, so the arranger never links them to anything. In C# that is fine: each one is written
///     after the other, and a frame that answers 400 or 404 returns early. F# has no early return, so a frame that can
///     stop the request has to write the rest of the method inside its <c>else</c> branch, and that needs a
///     <see cref="Frame.Next" />. These helpers give each absorbed frame a <see cref="Next" /> that only F# follows.
/// </summary>
internal static class FSharpInlineFrames
{
    /// <summary>
    ///     Returns a writer that renders <paramref name="frame" /> as F# and then <paramref name="rest" />, inside
    ///     whatever branch the frame opens. The link is made once: a frame that already continues into an F#-only
    ///     step keeps it, since the steps a parent builds only depend on the parent's own state.
    /// </summary>
    public static Action<GeneratedMethod, ISourceWriter> Through(Frame frame, Action<GeneratedMethod, ISourceWriter> rest)
    {
        if (frame.Next == null)
        {
            frame.Next = new FSharpOnlyStep(rest);
        }
        else if (frame.Next is not FSharpOnlyStep)
        {
            throw new InvalidOperationException(
                $"The binding frame {frame} is already followed by {frame.Next}, so it cannot be written inline as F#");
        }

        return (method, writer) => frame.GenerateFSharpCode(method, writer);
    }

    /// <summary>
    ///     The parent's own continuation: the rest of the chain, or the no-op that ends an F# branch when there is none
    /// </summary>
    public static Action<GeneratedMethod, ISourceWriter> NextOf(Frame parent)
    {
        return (method, writer) => StrictQueryBinding.WriteFSharpNextOrAbort(parent.Next, method, writer);
    }

    /// <summary>
    ///     Writes nothing in C#, where the parent writes its absorbed frames one after another, and continues into the
    ///     parent's next step in F#
    /// </summary>
    private sealed class FSharpOnlyStep : SyncFrame
    {
        private readonly Action<GeneratedMethod, ISourceWriter> _writeFSharp;

        public FSharpOnlyStep(Action<GeneratedMethod, ISourceWriter> writeFSharp)
        {
            _writeFSharp = writeFSharp;
        }

        public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
        {
            // Deliberately empty, and deliberately not following Next: C# writes the absorbed frames in sequence
        }

        public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
        {
            _writeFSharp(method, writer);
        }
    }
}
