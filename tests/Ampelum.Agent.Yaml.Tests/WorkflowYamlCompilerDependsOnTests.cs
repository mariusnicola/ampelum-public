using Shouldly;
using SignalGrid.Ampelum.Agent.Yaml;
using Xunit;

namespace SignalGrid.Ampelum.Agent.Yaml.Tests;

/// <summary>Plan 0062 item E: a step listed twice in one depends_on is a compile error, because the run would crash on the repeated key.</summary>
public sealed class WorkflowYamlCompilerDependsOnTests
{
    [Fact]
    public void Distinct_dependencies_compile()
    {
        const string yaml = """
            id: wf
            version: 1.0.0
            steps:
              - { id: a }
              - { id: b }
              - { id: c }
              - { id: d }
              - { id: finish, kind: join, depends_on: [a, b, c, d] }
            """;

        var result = WorkflowYamlCompiler.Compile(yaml);

        result.Errors.ShouldBeEmpty();
        result.Success.ShouldBeTrue();
    }

    [Fact]
    public void A_dependency_listed_twice_is_a_compile_error()
    {
        const string yaml = """
            id: wf
            version: 1.0.0
            steps:
              - { id: a }
              - { id: finish, kind: join, depends_on: [a, a] }
            """;

        var result = WorkflowYamlCompiler.Compile(yaml);

        result.Success.ShouldBeFalse();
        result.Errors.ShouldHaveSingleItem().ShouldBe("Step 'finish' lists 'a' more than once in depends_on; list each step once.");
    }

    [Fact]
    public void An_id_listed_three_times_gives_one_error()
    {
        const string yaml = """
            id: wf
            version: 1.0.0
            steps:
              - { id: a }
              - { id: finish, kind: join, depends_on: [a, a, a] }
            """;

        var result = WorkflowYamlCompiler.Compile(yaml);

        result.Success.ShouldBeFalse();
        result.Errors.ShouldHaveSingleItem().ShouldContain("Step 'finish' lists 'a' more than once");
    }

    [Fact]
    public void Repeats_and_unknown_ids_are_all_reported()
    {
        const string yaml = """
            id: wf
            version: 1.0.0
            steps:
              - { id: a }
              - { id: b }
              - { id: join1, kind: join, depends_on: [a, a, nowhere] }
              - { id: join2, kind: join, depends_on: [b, b] }
            """;

        var result = WorkflowYamlCompiler.Compile(yaml);

        result.Success.ShouldBeFalse();
        result.Errors.Count.ShouldBe(3);
        result.Errors.ShouldContain("Step 'join1' lists 'a' more than once in depends_on; list each step once.");
        result.Errors.ShouldContain("Step 'join1' depends on unknown step 'nowhere'.");
        result.Errors.ShouldContain("Step 'join2' lists 'b' more than once in depends_on; list each step once.");
    }
}
