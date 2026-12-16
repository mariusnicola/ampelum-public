using System.Text.Json.Nodes;

namespace SignalGrid.Ampelum.Agent.OpenApi;

/// <summary>Makes the next <paramref name="Count"/> calls to <paramref name="Operation"/> fail. Kind is timeout, 429, 500 or malformed.</summary>
/// <param name="Operation">The operation id.</param>
/// <param name="Kind">timeout (504), 429, 500, or malformed (a 200 with a text that is not JSON).</param>
/// <param name="Count">How many calls it spoils.</param>
public sealed record SimulatedFault(string Operation, string Kind, int Count);

/// <summary>The answer to one call.</summary>
/// <param name="Status">The HTTP status.</param>
/// <param name="Body">The JSON body; null when there is none.</param>
/// <param name="Error">What went wrong; null on success.</param>
public sealed record SimulatedResponse(int Status, JsonNode? Body, string? Error)
{
    /// <summary>True for a 2xx status.</summary>
    public bool IsSuccess => IsSuccessStatus(Status);

    /// <summary>The kind of the injected fault that made this answer, or null.</summary>
    public string? Fault { get; init; }

    /// <summary>The 2xx test on a bare status.</summary>
    /// <param name="status">The HTTP status.</param>
    /// <returns>True for 200 to 299.</returns>
    // Not a limit: the HTTP success range 200 to 299.
    public static bool IsSuccessStatus(int status) => status is >= 200 and < 300;

    /// <summary>The answer as a tool result; a 504, 429, 500 or a malformed answer is retryable, any other failure is final.</summary>
    /// <param name="operationId">The tool name.</param>
    /// <param name="now">The time of the result.</param>
    /// <returns>The tool result.</returns>
    public ToolResult ToToolResult(string operationId, DateTimeOffset now)
    {
        var json = Body is JsonObject or JsonArray;
        var error = IsSuccess
            ? json ? null : $"{operationId} answered {Status} with a body that is not JSON"
            : $"{operationId} answered {Status}: {Error}";
        // Not a limit: the three statuses a retry can cure, as in samples/Ampelum.Samples.SopToWorkflow/Running/WorkflowHost.cs:228.
        var retryable = IsSuccess ? !json : Status is 504 or 429 or 500;
        return new ToolResult(operationId, error is null, error is null ? Body!.ToJsonString() : null, error, now, TimeSpan.Zero)
        {
            Retryable = retryable,
        };
    }
}

/// <summary>One call as the simulator saw it, in order.</summary>
/// <param name="Operation">The operation id as called; it may be unknown.</param>
/// <param name="Args">A copy of the arguments.</param>
/// <param name="IdempotencyKey">The key, or null.</param>
/// <param name="Response">The answer.</param>
public sealed record SimulatedCall(string Operation, JsonObject Args, string? IdempotencyKey, SimulatedResponse Response)
{
    /// <summary>The status of the answer.</summary>
    public int Status => Response.Status;
}

/// <summary>Faults and hooks of an <see cref="OpenApiSimulator"/>.</summary>
public sealed record OpenApiSimulatorOptions
{
    /// <summary>Calls to spoil.</summary>
    public IReadOnlyList<SimulatedFault> Faults { get; init; } = [];

    /// <summary>For POST, PATCH, PUT and DELETE, after the fault and before any change: a response refuses the call, null lets it through.</summary>
    public Func<OpenApiToolOperation, JsonObject, JsonArray, SimulatedResponse?>? BeforeWrite { get; init; }

    /// <summary>For POST, after the id is set and before the schema fill: may change the new row.</summary>
    public Action<OpenApiToolOperation, JsonObject, JsonObject>? OnCreate { get; init; }

    /// <summary>After every call, under the gate; the operation is null when the operation id is unknown.</summary>
    public Action<OpenApiToolOperation?, SimulatedCall>? OnCall { get; init; }
}
