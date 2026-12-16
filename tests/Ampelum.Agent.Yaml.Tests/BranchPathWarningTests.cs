using SignalGrid.Ampelum.Agent.Yaml;
using Shouldly;
using Xunit;

namespace SignalGrid.Ampelum.Agent.Yaml.Tests;

public sealed class BranchPathWarningTests
{
    static WorkflowCompilationResult Compile(string steps)
    {
        var result = WorkflowYamlCompiler.Compile("id: wf\nversion: 1.0.0\nsteps:\n" + steps);
        result.Success.ShouldBeTrue(string.Join("; ", result.Errors));
        return result;
    }

    const string Branch = """
          - { id: gate, kind: branch, branch_targets: [approve, reject] }
          - { id: approve, depends_on: [gate] }
          - { id: reject, depends_on: [gate] }

        """;

    [Fact]
    public void A_step_on_two_exclusive_paths_is_warned_once_by_step_and_branch()
    {
        var result = Compile(Branch + """
              - { id: mail, depends_on: [approve] }
              - { id: notify, depends_on: [mail, reject] }
              - { id: archive, depends_on: [notify] }
            """);

        var warning = result.Warnings.ShouldHaveSingleItem();
        warning.ShouldContain("'notify'");
        warning.ShouldContain("'gate'");
    }

    [Fact]
    public void A_join_and_the_steps_after_it_get_no_warning() =>
        Compile(Branch + """
              - { id: merge, kind: join, depends_on: [approve, reject] }
              - { id: after, depends_on: [merge] }
              - { id: later, depends_on: [after, gate] }
            """).Warnings.ShouldBeEmpty();

    [Fact]
    public void A_join_keeps_what_all_its_dependencies_require() =>
        Compile(Branch + """
              - { id: a1, depends_on: [approve] }
              - { id: a2, depends_on: [approve] }
              - { id: both, kind: join, depends_on: [a1, a2] }
              - { id: notify, depends_on: [both, reject] }
            """).Warnings.ShouldHaveSingleItem().ShouldContain("'notify'");

    [Fact]
    public void Targets_of_two_different_branches_get_no_warning() =>
        Compile(Branch + """
              - { id: other, kind: branch, branch_targets: [x, y] }
              - { id: x, depends_on: [other] }
              - { id: y, depends_on: [other] }
              - { id: notify, depends_on: [approve, x] }
            """).Warnings.ShouldBeEmpty();

    [Fact]
    public void A_dependency_cycle_does_not_hang_the_compiler() =>
        Compile(Branch + """
              - { id: one, depends_on: [two, approve] }
              - { id: two, depends_on: [one] }
            """).Warnings.ShouldBeEmpty();
}
