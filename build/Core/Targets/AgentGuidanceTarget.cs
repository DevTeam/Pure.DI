namespace Build.Core.Targets;

class AgentGuidanceTarget(
    AgentGuidanceCheck agentGuidanceCheck,
    Commands commands)
    : IInitializable, ITarget<int>
{
    public Task InitializeAsync(CancellationToken cancellationToken) => commands.RegisterAsync(
        this, "Check the agent guidance copies in the project templates", "agent-guidance", "ag");

    public Task<int> RunAsync(CancellationToken cancellationToken)
    {
        agentGuidanceCheck.EnsureSynchronized();
        Summary("The agent guidance copies in the templates are in sync.");
        return Task.FromResult(0);
    }
}
