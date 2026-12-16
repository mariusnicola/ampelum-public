using System.Reflection;
using Microsoft.CodeAnalysis.Scripting;
using SignalGrid.Ampelum.Tools;
using SignalGrid.Ampelum.Tools.CodeInterpreter;
using Shouldly;
using Xunit;

namespace Ampelum.Tools.CodeInterpreter.Tests;

public sealed class CodeInterpreterToolTests
{
    [Fact]
    public async Task CodeInterpreter_Computes_Sum_OfRange()
    {
        var tool = new CodeInterpreterTool("Enumerable.Range(1, 10).Sum()");
        var r = await tool.InvokeAsync(TestContext.Current.CancellationToken);
        r.Value.ShouldBe(55);
        r.Display.ShouldBe("55");
    }

    [Fact]
    public async Task CodeInterpreter_NullExpression_YieldsEmptyDisplay()
    {
        var tool = new CodeInterpreterTool("(string?)null");
        var r = await tool.InvokeAsync(TestContext.Current.CancellationToken);
        r.Value.ShouldBeNull();
        r.Display.ShouldBe("");
    }

    [Fact]
    public void NameDescription_NonEmpty_AndCodePropExposed()
    {
        var tool = new CodeInterpreterTool("1+1");
        tool.Name.ShouldBe("code_interpreter");
        tool.Description.ShouldNotBeNullOrWhiteSpace();
        tool.Code.ShouldBe("1+1");
    }

    [Fact]
    public void HasToolCategory_Compute()
    {
        var attr = typeof(CodeInterpreterTool).GetCustomAttribute<ToolCategoryAttribute>();
        attr.ShouldNotBeNull();
        attr!.Kind.ShouldBe(ToolCategoryKind.Compute);
    }

    [Fact]
    public async Task CodeInterpreter_ACompileErrorThrowsWithTheDiagnostic()
    {
        var tool = new CodeInterpreterTool("1 +");
        var ex = await Should.ThrowAsync<CompilationErrorException>(
            async () => await tool.InvokeAsync(TestContext.Current.CancellationToken));
        ex.Message.ShouldContain("CS");
    }

    [Fact]
    public async Task CodeInterpreter_ARuntimeExceptionReachesTheCaller()
    {
        var tool = new CodeInterpreterTool("throw new InvalidOperationException(\"boom\");");
        var ex = await Should.ThrowAsync<InvalidOperationException>(
            async () => await tool.InvokeAsync(TestContext.Current.CancellationToken));
        ex.Message.ShouldBe("boom");
    }

    [Fact]
    public async Task CodeInterpreter_HonoursACancelledToken()
    {
        var tool = new CodeInterpreterTool("1 + 1");
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(
            async () => await tool.InvokeAsync(cts.Token));
    }
}
