using BeanCode.Harness.Core.Chat;

namespace BeanCode.Harness.Core.Agent;

/// <summary>
/// A round on a <see cref="Turn"/> over a chat, for an agent that owns its chat: the stream's chunks are parsed
/// into events only in <see cref="Turn"/> (<c>turnModelRound</c>, <c>agent-loop.ts:140-166</c>). The round's
/// <c>Options</c> belong to the main session and are not used.
/// </summary>
public static class TurnModelRound
{
    public static IModelRoundSource Create(ILlmChat chat, string model, TurnRunOptions? options = null) =>
        new Source(chat, model, options);

    private sealed class Source(ILlmChat chat, string model, TurnRunOptions? options) : IModelRoundSource
    {
        public ModelRound SendRound(AgentLoopRound round, CancellationToken cancellationToken)
        {
            var turn = new Turn(chat, round.PromptId);
            return new ModelRound
            {
                Events = turn.RunAsync(model, round.Parts, cancellationToken, options),
                Turn = turn,
            };
        }
    }
}
