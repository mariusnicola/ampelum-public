using Shouldly;
using SignalGrid.Ampelum.Agent.Yaml;
using Xunit;

namespace SignalGrid.Ampelum.Agent.Yaml.Tests;

public sealed class WorkflowYamlCompilerBranchTests
{
    [Fact]
    public void An_unknown_branch_target_lists_the_valid_step_ids()
    {
        const string yaml = """
            id: wf
            version: 1.0.0
            steps:
              - { id: gate, kind: branch, branch_targets: [approve, nowhere] }
              - { id: approve, depends_on: [gate] }
              - { id: reject, depends_on: [gate] }
            """;

        var result = WorkflowYamlCompiler.Compile(yaml);

        result.Success.ShouldBeFalse();
        var error = result.Errors.Single(e => e.Contains("targets unknown step 'nowhere'", StringComparison.Ordinal));
        error.ShouldStartWith("Branch step 'gate' targets unknown step 'nowhere'.");
        foreach (var id in new[] { "gate", "approve", "reject" })
            error.ShouldContain(id);
    }
}
