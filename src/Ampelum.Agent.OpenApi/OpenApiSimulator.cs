using System.Text.Json.Nodes;
using SignalGrid.Ampelum.Agent.Orchestration;

namespace SignalGrid.Ampelum.Agent.OpenApi;

/// <summary>Serves OpenAPI operations from in-memory rows, one array per resource, one call at a time.</summary>
public sealed class OpenApiSimulator
{
    /// <summary>The seed of the fill of a created row; a preview row uses the same one.</summary>
    // Not a limit: the seed value, so a created row reads like its seed row.
    public const int ResponseSeed = 1;

    /// <summary>The text between the resource and the counter in the id of a created row.</summary>
    // Not a limit: the id format of a created row, kept in one place for the library and its callers.
    public const string IdSeparator = "-";

    /// <summary>The id of the <paramref name="number"/>th row created in <paramref name="resource"/>.</summary>
    /// <param name="resource">The resource name.</param>
    /// <param name="number">The counter, starting at 1.</param>
    /// <returns>The resource, the separator and the number.</returns>
    public static string IdFor(string resource, int number) => $"{resource}{IdSeparator}{number}";

    private static readonly string[] FaultKinds = ["timeout", "429", "500", "malformed"];

    private readonly Dictionary<string, OpenApiToolOperation> _operations;
    private readonly OpenApiSimulatorOptions _options;
    private readonly Dictionary<string, JsonArray> _resources = new(StringComparer.Ordinal);
    private readonly List<SimulatedFault> _faults;
    private readonly Dictionary<(string Operation, string Key), SimulatedResponse> _remembered = new();
    private readonly Dictionary<string, int> _ids = new(StringComparer.Ordinal);
    private readonly List<SimulatedCall> _calls = new();
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Creates a simulator.</summary>
    /// <param name="operations">The operations to serve.</param>
    /// <param name="given">Rows to start with, one array per resource; copied.</param>
    /// <param name="options">Faults and hooks.</param>
    public OpenApiSimulator(IReadOnlyList<OpenApiToolOperation> operations, JsonObject? given = null, OpenApiSimulatorOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(operations);
        _options = options ?? new OpenApiSimulatorOptions();
        _operations = operations.ToDictionary(o => o.Id, StringComparer.Ordinal);

        foreach (var fault in _options.Faults)
        {
            if (!FaultKinds.Contains(fault.Kind))
            {
                throw new ArgumentException($"Fault kind \"{fault.Kind}\" is not one of timeout, 429, 500, malformed.", nameof(options));
            }
        }

        _faults = _options.Faults.ToList();

        foreach (var (resource, rows) in given ?? new JsonObject())
        {
            if (rows is not JsonArray array)
            {
                throw new ArgumentException($"Given \"{resource}\" must be an array of rows.", nameof(given));
            }

            _resources[resource] = (JsonArray)array.DeepClone();
        }

        State = new JsonObject();
        foreach (var (resource, rows) in _resources)
        {
            State[resource] = rows;
        }

        // Every operation's resource exists from the start, so a count of its rows is 0, not missing.
        foreach (var operation in operations)
        {
            RowsFor(ResourceOf(operation));
        }
    }

    /// <summary>One array per resource: the given rows and every row stored.</summary>
    public JsonObject State { get; }

    /// <summary>The rows per resource, live.</summary>
    public IReadOnlyDictionary<string, JsonArray> Resources => _resources;

    /// <summary>Every call, in order.</summary>
    public IReadOnlyList<SimulatedCall> Calls => _calls;

    /// <summary>The resource of an operation: the last literal segment of its path, or root.</summary>
    /// <param name="operation">The operation.</param>
    /// <returns>The resource name.</returns>
    public static string ResourceOf(OpenApiToolOperation operation)
    {
        ArgumentNullException.ThrowIfNull(operation);
        // "/" has no literal segment.
        return operation.Path.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault(s => !s.StartsWith('{')) ?? "root";
    }

    /// <summary>Serves one call.</summary>
    /// <param name="operationId">The operation id.</param>
    /// <param name="args">The arguments.</param>
    /// <param name="idempotencyKey">A key; a 2xx answer is replayed for the same key and operation.</param>
    /// <param name="ct">Cancels the wait for the gate.</param>
    /// <returns>The answer.</returns>
    public async Task<SimulatedResponse> CallAsync(string operationId, JsonObject args, string? idempotencyKey, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(operationId);
        ArgumentNullException.ThrowIfNull(args);
        await _gate.WaitAsync(ct);
        try
        {
            var response = Execute(operationId, args, idempotencyKey);
            var call = new SimulatedCall(operationId, (JsonObject)args.DeepClone(), idempotencyKey, Copy(response));
            _calls.Add(call);
            _options.OnCall?.Invoke(_operations.GetValueOrDefault(operationId), call);
            return response;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static SimulatedResponse Copy(SimulatedResponse response) => response with { Body = response.Body?.DeepClone() };

    private static SimulatedResponse NotFound(OpenApiToolOperation op) => new(404, null, $"{op.Id}: not found");

    private static string? PathParameter(OpenApiToolOperation op) => op.Parameters.FirstOrDefault(p => p.In == "path")?.Name;

    private static Dictionary<string, JsonNode?> AsArgs(JsonObject args) => args.ToDictionary(p => p.Key, p => p.Value);

    /// <summary>The row index that the library's lookup picks for the path parameter, or -1.</summary>
    private static int FindIndex(JsonArray rows, string param, JsonObject args) =>
        WorkflowValue.FindElement(rows, param, AsArgs(args)) is { } element ? rows.IndexOf(element) : -1;

    private SimulatedResponse Execute(string operationId, JsonObject args, string? key)
    {
        if (!_operations.TryGetValue(operationId, out var op))
        {
            return new SimulatedResponse(404, null, $"unknown operation {operationId}");
        }

        if (key is not null && _remembered.TryGetValue((operationId, key), out var stored))
        {
            return Copy(stored);
        }

        var fault = TakeFault(operationId);
        if (fault is not null)
        {
            return fault;
        }

        var response = Dispatch(op, args);

        // Remember the answer for the idempotency key only when its status is 2xx.
        if (key is not null && response.IsSuccess)
        {
            _remembered[(operationId, key)] = Copy(response);
        }

        return response;
    }

    private SimulatedResponse Dispatch(OpenApiToolOperation op, JsonObject args)
    {
        if (op.Method is "POST" or "PATCH" or "PUT" or "DELETE"
            && _options.BeforeWrite?.Invoke(op, args, RowsFor(ResourceOf(op))) is { } refusal)
        {
            return refusal;
        }

        return op.Method switch
        {
            "GET" => Get(op, args),
            "POST" => Post(op, args),
            "PATCH" => Change(op, args, replace: false),
            "PUT" => Change(op, args, replace: true),
            "DELETE" => Delete(op, args),
            _ => new SimulatedResponse(405, null, $"method {op.Method} is not simulated"),
        };
    }

    private SimulatedResponse? TakeFault(string operationId)
    {
        var index = _faults.FindIndex(f => f.Operation == operationId && f.Count > 0);
        if (index < 0)
        {
            return null;
        }

        var fault = _faults[index];
        _faults[index] = fault with { Count = fault.Count - 1 };
        var answer = fault.Kind switch
        {
            "timeout" => new SimulatedResponse(504, null, "timeout"),
            "429" => new SimulatedResponse(429, null, "rate limited"),
            "500" => new SimulatedResponse(500, null, "server error"),
            _ => new SimulatedResponse(200, JsonValue.Create("{not json"), null),
        };
        return answer with { Fault = fault.Kind };
    }

    // A GET with no path parameter, or whose answer is a list, lists rows; every other one reads one row.
    private SimulatedResponse Get(OpenApiToolOperation op, JsonObject args)
    {
        var rows = RowsFor(ResourceOf(op));
        var param = PathParameter(op);
        if (param is null || OpenApiToolSchema.TypeOf(op.ResponseSchema) == "array")
        {
            return List(op, rows, args);
        }

        var index = FindIndex(rows, param, args);
        return index < 0 ? NotFound(op) : new SimulatedResponse(200, rows[index]!.DeepClone(), null);
    }

    // An argument filters only when some row has a field of that name: paging and sorting arguments change nothing.
    private static SimulatedResponse List(OpenApiToolOperation op, JsonArray rows, JsonObject args)
    {
        var filters = args
            .Where(arg => arg.Value is not null && rows.Any(row => row is JsonObject o && o.ContainsKey(arg.Key)))
            .ToList();
        var found = new JsonArray(rows
            .Where(row => filters.All(f => row is JsonObject o && WorkflowValue.AreEqual(o[f.Key], f.Value)))
            .Select(row => row?.DeepClone())
            .ToArray());
        // An answer that wraps its list, such as { items: [...] }, keeps that shape.
        var wrapper = (op.ResponseSchema?["properties"] as JsonObject)?
            .FirstOrDefault(p => (p.Value as JsonObject)?["items"] is not null).Key;
        return new SimulatedResponse(200, wrapper is null ? found : new JsonObject { [wrapper] = found }, null);
    }

    private SimulatedResponse Post(OpenApiToolOperation op, JsonObject args)
    {
        var resource = ResourceOf(op);
        var rows = RowsFor(resource);
        var row = (JsonObject)args.DeepClone();
        var number = NextId(resource);
        row["id"] = IdFor(resource, number);
        _options.OnCreate?.Invoke(op, args, row);

        // The answer promises every property of its 2xx schema: each one the request and the hook did not set gets its seed value.
        if (op.ResponseSchema is { } answer)
        {
            foreach (var (name, value) in OpenApiSeed.Record(answer, ResponseSeed, number))
            {
                if (!row.ContainsKey(name))
                {
                    row[name] = value?.DeepClone();
                }
            }
        }

        rows.Add(row);
        return new SimulatedResponse(201, row.DeepClone(), null);
    }

    // PATCH writes the arguments over the row; PUT replaces the row and keeps only its id.
    private SimulatedResponse Change(OpenApiToolOperation op, JsonObject args, bool replace)
    {
        var rows = RowsFor(ResourceOf(op));
        var param = PathParameter(op);
        var index = param is null ? -1 : FindIndex(rows, param, args);
        if (index < 0)
        {
            return NotFound(op);
        }

        var row = (JsonObject)rows[index]!;
        if (replace)
        {
            var id = row["id"]?.DeepClone();
            row.Clear();
            if (id is not null)
            {
                row["id"] = id;
            }
        }

        foreach (var (name, value) in args.Where(a => !replace || a.Key != "id"))
        {
            row[name] = value?.DeepClone();
        }

        return new SimulatedResponse(200, row.DeepClone(), null);
    }

    private SimulatedResponse Delete(OpenApiToolOperation op, JsonObject args)
    {
        var rows = RowsFor(ResourceOf(op));
        var param = PathParameter(op);
        var index = param is null ? -1 : FindIndex(rows, param, args);
        if (index < 0)
        {
            return NotFound(op);
        }

        var row = rows[index]!.DeepClone();
        rows.RemoveAt(index);
        return new SimulatedResponse(200, row, null);
    }

    private JsonArray RowsFor(string resource)
    {
        if (!_resources.TryGetValue(resource, out var rows))
        {
            rows = new JsonArray();
            _resources[resource] = rows;
            State[resource] = rows;
        }

        return rows;
    }

    private int NextId(string resource)
    {
        _ids[resource] = _ids.GetValueOrDefault(resource) + 1;
        return _ids[resource];
    }
}
